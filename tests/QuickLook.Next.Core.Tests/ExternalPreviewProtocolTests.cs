using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ExternalPreviewProtocolTests
{
    [Theory]
    [InlineData("Toggle|C:\\files\\\u6d4b\u8bd5.txt\n", "Toggle", "C:\\files\\\u6d4b\u8bd5.txt")]
    [InlineData("Switch|\\\\server\\share\\folder\r\n", "Switch", "\\\\server\\share\\folder")]
    [InlineData("Toggle|D:\\\n", "Toggle", "D:\\")]
    [InlineData("Switch|\\\\?\\C:\\very long\\path.txt\n", "Switch", "\\\\?\\C:\\very long\\path.txt")]
    [InlineData("Switch|\\\\?\\UNC\\server\\share\\a.txt\n", "Switch", "\\\\?\\UNC\\server\\share\\a.txt")]
    [InlineData("Switch|\\\\?\\Volume{01234567-89ab-cdef-0123-456789abcdef}\\a.txt\n", "Switch", "\\\\?\\Volume{01234567-89ab-cdef-0123-456789abcdef}\\a.txt")]
    public void Valid_line_preserves_the_absolute_path(string line, string action, string path)
        => Assert.Equal(new ExternalPreviewRequest(Enum.Parse<ExternalPreviewAction>(action), path), ExternalPreviewProtocol.Parse(Encoding.UTF8.GetBytes(line)));

    [Theory]
    [InlineData("")]
    [InlineData("\uFEFFToggle|C:\\file.txt\n")]
    [InlineData("toggle|C:\\file.txt\n")]
    [InlineData("Open|C:\\file.txt\n")]
    [InlineData("Toggle|\n")]
    [InlineData("Toggle|file.txt\n")]
    [InlineData("Toggle|C:file.txt\n")]
    [InlineData("Switch|\\folder\\file.txt\n")]
    [InlineData("Switch|/folder/file.txt\n")]
    [InlineData("Toggle|\\\\server\n")]
    [InlineData("Toggle|\\\\server\\\n")]
    [InlineData("Toggle|\\\\.\\pipe\\name\n")]
    [InlineData("Toggle|\\\\?\\GLOBALROOT\\Device\\HarddiskVolume1\\a.txt\n")]
    [InlineData("Toggle|C:\\file.txt|extra\n")]
    [InlineData("Toggle|C:\\file\0.txt\n")]
    [InlineData("Toggle|C:\\file\r.txt\n")]
    [InlineData("Toggle|C:\\file\n.txt\n")]
    [InlineData("Toggle|C:\\file.txt")]
    [InlineData("Toggle|C:\\file.txt\r")]
    [InlineData("Toggle|C:\\file.txt\n\n")]
    [InlineData("Toggle|C:\\file.txt\nSwitch|C:\\other.txt\n")]
    [InlineData("Toggle|C:\\file.txt\ntrailing")]
    public void Invalid_lines_are_rejected(string line)
        => Assert.Null(ExternalPreviewProtocol.Parse(Encoding.UTF8.GetBytes(line)));

    [Fact]
    public void Invalid_utf8_is_rejected_without_replacement_characters()
        => Assert.Null(ExternalPreviewProtocol.Parse([.. "Toggle|C:\\"u8, 0xc0, 0xaf, (byte)'\n']));

    [Fact]
    public async Task Wire_limit_counts_utf8_bytes_and_the_line_ending()
    {
        int max = ExternalPreviewProtocol.MaximumRequestBytes;
        byte[] exact = Encoding.UTF8.GetBytes("Switch|C:\\" + new string('\u00e9', (max - 12) / 2) + "a\n");
        Assert.Equal(max, exact.Length);
        Assert.NotNull(await ExternalPreviewProtocol.ReadAsync(new MemoryStream(exact), new byte[max + 1], CancellationToken.None));
        Assert.Null(await ExternalPreviewProtocol.ReadAsync(new MemoryStream([.. exact[..^1], (byte)'a', (byte)'\n']),
            new byte[max + 1], CancellationToken.None));
    }

    [Fact]
    public void Pipe_name_is_scoped_by_the_current_sid_and_process_session()
    {
        if (!OperatingSystem.IsWindows()) return;
        using WindowsIdentity user = WindowsIdentity.GetCurrent();
        using Process process = Process.GetCurrentProcess();
        Assert.Equal(FormattableString.Invariant($"QuickLook.Next.Preview.v1.{user.User!.Value}.{process.SessionId}"),
            ExternalPreviewServer.CurrentPipeName());
    }

    [Fact]
    public async Task Pipe_rejects_incomplete_and_multiple_requests_then_accepts_a_fragmented_valid_request()
    {
        if (!OperatingSystem.IsWindows()) return;
        string name = $"QuickLook.Next.Preview.Test.{Guid.NewGuid():N}";
        var channel = Channel.CreateUnbounded<ExternalPreviewRequest>();
        using var server = new ExternalPreviewServer(name, (request, _) =>
        {
            Assert.True(channel.Writer.TryWrite(request));
            return Task.CompletedTask;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task SendAsync(params string[] fragments)
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeout.Token);
            foreach (string fragment in fragments)
                await client.WriteAsync(Encoding.UTF8.GetBytes(fragment), timeout.Token);
        }
        await SendAsync("Toggle|C:\\incomplete");
        await SendAsync("Toggle|C:\\first\n", "Switch|C:\\second\n");
        await SendAsync("Tog", "gle|C:\\\u6d4b\u8bd5.txt", "\r\n");
        Assert.Equal(new ExternalPreviewRequest(ExternalPreviewAction.Toggle, "C:\\\u6d4b\u8bd5.txt"),
            await channel.Reader.ReadAsync(timeout.Token));
    }

    [Fact]
    public async Task Stalled_client_times_out_and_does_not_block_the_next_request()
    {
        if (!OperatingSystem.IsWindows()) return;
        string name = $"QuickLook.Next.Preview.Test.{Guid.NewGuid():N}";
        var received = new TaskCompletionSource<ExternalPreviewRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new ExternalPreviewServer(name, (request, _) =>
        {
            received.TrySetResult(request);
            return Task.CompletedTask;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stalled = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous);
        await stalled.ConnectAsync(timeout.Token);
        await stalled.WriteAsync("Toggle|C:\\stalled.txt\n"u8.ToArray(), timeout.Token);
        using (var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous))
        {
            // This connect waits for the occupied server instance to disconnect the stalled client.
            await client.ConnectAsync(timeout.Token);
            await client.WriteAsync("Switch|C:\\next.txt\n"u8.ToArray(), timeout.Token);
        }
        Assert.Equal(new ExternalPreviewRequest(ExternalPreviewAction.Switch, "C:\\next.txt"),
            await received.Task.WaitAsync(timeout.Token));
    }

    [Fact]
    public async Task Shutdown_cancels_an_in_flight_dispatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        string name = $"QuickLook.Next.Preview.Test.{Guid.NewGuid():N}";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new ExternalPreviewServer(name, async (_, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { canceled.TrySetResult(); }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using (var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous))
        {
            await client.ConnectAsync(timeout.Token);
            await client.WriteAsync("Toggle|C:\\close.txt\n"u8.ToArray(), timeout.Token);
        }
        await entered.Task.WaitAsync(timeout.Token);
        server.Dispose();
        await canceled.Task.WaitAsync(timeout.Token);
    }
}
