using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.RasterHost.IntegrationTests;

public sealed class RasterHostStaticImageHandleTests
{
    [Fact]
    public async Task Static_image_refresh_uses_bounded_target_and_the_original_file_handle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        string id = Guid.NewGuid().ToString("N");
        string pipeName = $"quicklook_next_raster_refresh_test_{id}";
        string token = RandomNumberGenerator.GetHexString(32);
        string path = Path.Combine(Path.GetTempPath(), $"quicklook-next-refresh-{id}.png");
        string physicalPath = path + ".pinned";
        byte[] png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII=");
        await using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = Process.Start(new ProcessStartInfo(
            Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        bool exited = false;
        try
        {
            await File.WriteAllBytesAsync(physicalPath, png, ct);
            await pipe.WaitForConnectionAsync(ct);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), ct);
            Assert.True(Assert.IsType<HostReady>(await channel.ReceiveAsync(ct)).ImageRefreshSupported);

            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            using (pinned.Handle)
            {
                long remote = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                var probe = new FileProbe(path, ".png", png[..8]) { Kind = "image", Size = pinned.Length };
                await channel.SendAsync(new PreviewOpenHandle(id, remote, pinned.Length, path, probe)
                {
                    TargetWidth = 1,
                    TargetHeight = 1,
                }, ct);
            }
            PreviewSurface initial = await ReceiveStaticImagePreviewAsync(channel, host, id, ct);
            Assert.Equal((1u, 1u), (initial.Width, initial.Height));
            Assert.Equal((2u, 1u), (initial.ImageSourceWidth, initial.ImageSourceHeight));
            await File.WriteAllTextAsync(path, "Not the pinned image", ct);

            var invalid = new PreviewImageRefresh(id, 1, false) { TargetWidth = 0, TargetHeight = 4 };
            await channel.SendAsync(invalid, ct);
            Assert.Equal(new PreviewImageRefreshError(id, 1), await channel.ReceiveAsync(ct));

            await channel.SendAsync(new PreviewImageRefresh(id, 2, false) { TargetWidth = 2, TargetHeight = 2 }, ct);
            var refined = Assert.IsType<PreviewSurface>(await channel.ReceiveAsync(ct));
            await channel.SendAsync(new PreviewSurfaceRelease(refined.TransferId), ct);
            Assert.Equal(id, refined.RequestId);
            Assert.Equal(2L, refined.ImageGeneration);
            Assert.Equal((2u, 1u), (refined.Width, refined.Height));
            Assert.Equal((2u, 1u), (refined.ImageSourceWidth, refined.ImageSourceHeight));
            await channel.SendAsync(new PreviewImageRefreshClose(id, refined.ImageGeneration), ct);
            await channel.SendAsync(new PreviewClose(id), ct);
            await channel.SendAsync(new PreviewImageRefresh(id, 3, false) { TargetWidth = 2, TargetHeight = 2 }, ct);
            Assert.Equal(new PreviewImageRefreshError(id, 3), await channel.ReceiveAsync(ct));
        }
        finally
        {
            exited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            File.Delete(path);
            File.Delete(physicalPath);
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, exited);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1024)]
    public async Task Mixed_format_reopens_release_sources_and_ignore_previous_request_close(bool cancelBeforeReceiving, int pipeBufferSize)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_mixed_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, pipeBufferSize, pipeBufferSize);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-mixed-{Guid.NewGuid():N}.bin");
        string logicalStem = Path.Combine(Path.GetTempPath(), $"missing-mixed-{Guid.NewGuid():N}");
        (string Extension, byte[] Bytes)[] corpus =
        [
            ("png", Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII=")),
            ("ico", await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.ico"), timeout.Token)),
            ("jpg", await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.jpg"), timeout.Token)),
            ("jpg", await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cmyk.jpg"), timeout.Token)),
            ("bmp", CreateOnePixelBmp()),
        ];
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        bool hostExited = false;
        var latencySamples = new List<MixedPreviewLatencySample>();
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await using var receiver = new RasterHostMessageReader(channel, timeout.Token);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await receiver.ReceiveAsync(timeout.Token));
            string? previousRequestId = null;
            for (int round = 0; round < 3; round++)
            {
                foreach (var sample in corpus)
                {
                    await File.WriteAllBytesAsync(physicalPath, sample.Bytes, timeout.Token);
                    string logicalPath = logicalStem + "." + sample.Extension;
                    Assert.False(File.Exists(logicalPath));
                    string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                    string? canceledRequestId = cancelBeforeReceiving
                        ? RandomNumberGenerator.GetHexString(32).ToLowerInvariant()
                        : null;
                    long? cancelSentTimestamp = null;
                    var openToComplete = Stopwatch.StartNew();
                    var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
                    try
                    {
                        var probe = new FileProbe(logicalPath, "." + sample.Extension,
                            sample.Bytes[..Math.Min(sample.Bytes.Length, 64)])
                        {
                            Kind = "image",
                            Size = pinned.Length,
                        };
                        if (canceledRequestId is not null)
                        {
                            long canceledHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                            await channel.SendAsync(new PreviewOpenHandle(
                                canceledRequestId, canceledHandle, pinned.Length, logicalPath, probe)
                            {
                                TargetWidth = 64,
                                TargetHeight = 64,
                            }, timeout.Token);
                            // Cancel without consuming any preview output, then reopen the same
                            // exact file object with a distinct request and receiver-owned HANDLE.
                            // The independent pipe reader still drains output, as it does in the App.
                            await channel.SendAsync(new PreviewClose(canceledRequestId), timeout.Token);
                            cancelSentTimestamp = Stopwatch.GetTimestamp();
                        }
                        long handle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                        await channel.SendAsync(new PreviewOpenHandle(
                            requestId, handle, pinned.Length, logicalPath, probe)
                        {
                            TargetWidth = 64,
                            TargetHeight = 64,
                        }, timeout.Token);
                    }
                    finally
                    {
                        pinned.Handle.Dispose();
                    }

                    // Pipe ordering places this stale close after the new open.
                    if (previousRequestId is not null)
                        await channel.SendAsync(new PreviewClose(previousRequestId), timeout.Token);
                    await ReceiveStaticImagePreviewAsync(channel, host, requestId, timeout.Token, canceledRequestId, receiver);
                    openToComplete.Stop();
                    Assert.False(TryOverwriteFile(physicalPath));
                    double? cancelToReadyMs = cancelSentTimestamp is long cancelTimestamp
                        ? Stopwatch.GetElapsedTime(cancelTimestamp).TotalMilliseconds
                        : null;
                    await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
                    var closeToWritable = Stopwatch.StartNew();
                    await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
                    closeToWritable.Stop();
                    latencySamples.Add(new MixedPreviewLatencySample(
                        sample.Extension,
                        round,
                        cancelBeforeReceiving,
                        openToComplete.Elapsed.TotalMilliseconds,
                        cancelToReadyMs,
                        closeToWritable.Elapsed.TotalMilliseconds));
                    Assert.False(host.HasExited);
                    previousRequestId = requestId;
                }
            }
        }
        finally
        {
            try { hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host); }
            finally { try { File.Delete(physicalPath); } catch { } }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
        if (pipeBufferSize == 0)
            WriteMixedPreviewLatencyReport(latencySamples, cancelBeforeReceiving);
    }

    [Fact]
    public async Task Repeated_system_codec_previews_return_resources_after_idle_trim()
    {
        const int warmupCycleCount = 8;
        const int measuredCycleCount = 24;
        const int handleRecoveryBudget = 16;
        const long privateByteRecoveryBudget = 32L * 1024 * 1024;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_wic_cycle_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        var startInfo = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        };
        startInfo.Environment["QL_IDLE_TRIM_SECONDS"] = "1";
        startInfo.Environment["QL_IDLE_TRIM_CHECK_MILLISECONDS"] = "100";
        using Process host = Process.Start(startInfo) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-wic-cycle-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-wic-cycle-{Guid.NewGuid():N}.png");
        byte[] image = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII=");
        bool hostExited = false;

        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            int baselineHandles = 0;
            int peakHandles = 0;
            long baselinePrivateBytes = 0;
            long peakPrivateBytes = 0;
            for (int cycle = 0; cycle <= warmupCycleCount + measuredCycleCount; cycle++)
            {
                await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
                string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
                long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                var probe = new FileProbe(logicalPath, ".png", image[..8])
                {
                    Kind = "image",
                    Size = pinned.Length,
                };
                await channel.SendAsync(new PreviewOpenHandle(
                    requestId,
                    hostHandle,
                    pinned.Length,
                    logicalPath,
                    probe)
                {
                    TargetWidth = 64,
                    TargetHeight = 64,
                }, timeout.Token);
                pinned.Handle.Dispose();

                PreviewSurface? surface = null;
                PreviewReady? ready = null;
                PreviewImageWaveform? waveform = null;
                while (surface is null || ready is null || waveform is null)
                {
                    ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                        ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed during system-codec cycle preview");
                    if (message is PreviewError error)
                        throw new Xunit.Sdk.XunitException(error.Message);
                    if (message is PreviewSurface receivedSurface)
                    {
                        surface = receivedSurface;
                        using var localSurfaceHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
                            WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, surface.SharedHandle),
                            ownsHandle: true);
                        Assert.False(localSurfaceHandle.IsInvalid);
                        await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                    }
                    ready = message as PreviewReady ?? ready;
                    waveform = message as PreviewImageWaveform ?? waveform;
                }

                await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
                await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
                host.Refresh();
                if (cycle == warmupCycleCount)
                {
                    baselineHandles = host.HandleCount;
                    baselinePrivateBytes = host.PrivateMemorySize64;
                }
                else if (cycle > warmupCycleCount)
                {
                    peakHandles = Math.Max(peakHandles, host.HandleCount);
                    peakPrivateBytes = Math.Max(peakPrivateBytes, host.PrivateMemorySize64);
                }
            }

            Assert.True(peakHandles > baselineHandles + handleRecoveryBudget);
            Assert.True(peakPrivateBytes >= baselinePrivateBytes);
            await WaitUntilAsync(() =>
            {
                host.Refresh();
                return host.HandleCount <= baselineHandles + handleRecoveryBudget
                    && host.PrivateMemorySize64 <= baselinePrivateBytes + privateByteRecoveryBudget;
            }, timeout.Token);
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public Task Repeated_image_handle_previews_release_sources_without_linear_handle_growth()
        => CheckImageHandleGrowthAsync(retainSurfaceTransfers: false);

    [Fact]
    public Task Image_handle_growth_probe_detects_an_unreleased_surface_per_preview()
        => CheckImageHandleGrowthAsync(retainSurfaceTransfers: true);

    private static async Task CheckImageHandleGrowthAsync(bool retainSurfaceTransfers)
    {
        // A fixed number of fast previews does not stabilize the hosted runtime's worker pool.
        // Compare equal 32-preview windows across 64 further previews, rather than an eight-sample
        // startup peak against every later transient. Keep the 12-handle budget: a one-per-preview
        // leak grows by at least 64 handles between the first and last windows. The positive control
        // deliberately withholds surface releases and must trip this same probe on the real host.
        const int warmupCycleCount = 64;
        const int windowCycleCount = 32;
        const int windowCount = 3;
        const int handleGrowthBudget = 12;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string pipeName = $"quicklook_next_raster_cycle_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-cycle-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-cycle-{Guid.NewGuid():N}.ico");
        byte[] image = await File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.ico"),
            timeout.Token);
        bool hostExited = false;
        var samples = new List<RasterResourceSample>();

        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            var peakHandles = new int[windowCount];
            // Thread counts are diagnostics only: each runtime thread owns handles, so they show
            // whether a budget failure follows thread growth or a per-preview resource.
            var peakThreads = new int[windowCount];
            for (int cycle = 0; cycle <= warmupCycleCount + windowCycleCount * windowCount; cycle++)
            {
                await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
                string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
                long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                var probe = new FileProbe(logicalPath, ".ico", image[..Math.Min(16, image.Length)])
                {
                    Kind = "image",
                    Size = pinned.Length,
                };
                await channel.SendAsync(new PreviewOpenHandle(
                    requestId,
                    hostHandle,
                    pinned.Length,
                    logicalPath,
                    probe)
                {
                    TargetWidth = 64,
                    TargetHeight = 64,
                }, timeout.Token);
                pinned.Handle.Dispose();

                PreviewSurface? surface = null;
                PreviewReady? ready = null;
                PreviewImageWaveform? waveform = null;
                while (surface is null || ready is null || waveform is null)
                {
                    ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                        ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed during cycle preview");
                    if (message is PreviewError error)
                        throw new Xunit.Sdk.XunitException(error.Message);
                    if (message is PreviewSurface receivedSurface)
                    {
                        surface = receivedSurface;
                        using var localSurfaceHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
                            WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, surface.SharedHandle),
                            ownsHandle: true);
                        Assert.False(localSurfaceHandle.IsInvalid);
                        // Keep the injected leak within the host's bounded 128-transfer capacity;
                        // all 96 deliberately retained handles are reclaimed on process teardown.
                        if (!retainSurfaceTransfers || cycle <= warmupCycleCount)
                            await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                    }
                    ready = message as PreviewReady ?? ready;
                    waveform = message as PreviewImageWaveform ?? waveform;
                }

                await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
                await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
                host.Refresh();
                int handleCount = host.HandleCount;
                int threadCount = host.Threads.Count;
                samples.Add(new RasterResourceSample(cycle, handleCount, threadCount));
                if (cycle > warmupCycleCount)
                {
                    int window = (cycle - warmupCycleCount - 1) / windowCycleCount;
                    peakHandles[window] = Math.Max(peakHandles[window], handleCount);
                    peakThreads[window] = Math.Max(peakThreads[window], threadCount);
                }
            }

            Assert.All(peakHandles, count => Assert.True(count > 0, "A handle-count window was not sampled."));
            bool growthDetected = peakHandles.Skip(1).Max() > peakHandles[0] + handleGrowthBudget;
            Assert.True(
                growthDetected == retainSurfaceTransfers,
                $"RasterHost handle growth probe: injectedLeak={retainSurfaceTransfers}, " +
                $"handleWindowPeaks=[{string.Join(",", peakHandles)}], budget={handleGrowthBudget}; " +
                $"threadWindowPeaks=[{string.Join(",", peakThreads)}], " +
                $"last={samples[^1]}. Samples: {JsonSerializer.Serialize(samples)}");
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
                WriteRasterResourceReport(samples, retainSurfaceTransfers);
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Theory]
    [InlineData("ico")]
    [InlineData("png")]
    [InlineData("jpg")]
    public async Task Image_handle_decodes_without_an_input_anchor_or_logical_path(string format)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string pipeName = $"quicklook_next_raster_{format}_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.{format}");
        bool hostExited = false;

        try
        {
            if (format == "ico")
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.ico"), physicalPath);
            else if (format == "jpg")
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "static.jpg"), physicalPath);
            else
                await File.WriteAllBytesAsync(physicalPath, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII="), timeout.Token);
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string requestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
            string extension = "." + format;
            byte[] magic = format switch
            {
                "ico" => [0, 0, 1, 0],
                "jpg" => [0xFF, 0xD8, 0xFF],
                _ => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
            };
            var probe = new FileProbe(logicalPath, extension, magic)
            {
                Kind = "image",
                Size = pinned.Length,
            };
            await channel.SendAsync(new PreviewOpenHandle(
                requestId,
                hostHandle,
                pinned.Length,
                logicalPath,
                probe)
            {
                TargetWidth = 64,
                TargetHeight = 64,
            }, timeout.Token);
            pinned.Handle.Dispose();

            PreviewSurface? surface = null;
            PreviewReady? ready = null;
            PreviewImageWaveform? waveform = null;
            var messageOrder = new List<Type>();
            while (surface is null || ready is null || waveform is null)
            {
                ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                    ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before completing the image preview");
                messageOrder.Add(message.GetType());
                if (message is PreviewError error)
                    throw new Xunit.Sdk.XunitException(error.Message);
                if (message is PreviewSurface receivedSurface)
                {
                    surface = receivedSurface;
                    using var localSurfaceHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
                        WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, surface.SharedHandle),
                        ownsHandle: true);
                    Assert.False(localSurfaceHandle.IsInvalid);
                    await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                }
                ready = message as PreviewReady ?? ready;
                waveform = message as PreviewImageWaveform ?? waveform;
            }

            Assert.Equal("image", ready.Kind);
            Assert.True(surface.Width > 0 && surface.Height > 0);
            Assert.Equal(requestId, waveform.RequestId);
            Assert.True(ImageWaveformBuilder.IsValid(waveform.Waveform));
            Assert.Equal(
                ImageWaveformBuilder.ScopeWidth * ImageWaveformBuilder.ScopeHeight * 3,
                waveform.Waveform.RgbDensity.Length);
            Assert.True(
                messageOrder.IndexOf(typeof(PreviewSurface))
                    < messageOrder.IndexOf(typeof(PreviewImageWaveform)));
            Assert.True(
                messageOrder.IndexOf(typeof(PreviewReady))
                    < messageOrder.IndexOf(typeof(PreviewImageWaveform)));
            string inputDirectory = Path.Combine(
                Path.GetTempPath(),
                "QuickLookNext",
                "raster-inputs",
                host.Id.ToString(),
                "input-" + requestId);
            Assert.False(Directory.Exists(inputDirectory));
            Assert.False(TryOverwriteFile(physicalPath));
            await channel.SendAsync(new PreviewClose(requestId), timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public async Task Image_metadata_child_keeps_an_independent_handle_lease_after_parent_close()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string pipeName = $"quicklook_next_raster_metadata_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-metadata-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-metadata-{Guid.NewGuid():N}.png");
        byte[] image = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEElEQVR42mP4z8DwH4QZGBgAAL8BA/2t7mQAAAAASUVORK5CYII=");
        bool hostExited = false;

        try
        {
            await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
            Assert.False(File.Exists(logicalPath));
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string parentRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            try
            {
                long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(pinned.Handle, host.SafeHandle);
                var probe = new FileProbe(
                    logicalPath,
                    ".png",
                    [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
                {
                    Kind = "image",
                    Size = pinned.Length,
                };
                await channel.SendAsync(new PreviewOpenHandle(
                    parentRequestId,
                    hostHandle,
                    pinned.Length,
                    logicalPath,
                    probe)
                {
                    TargetWidth = 64,
                    TargetHeight = 64,
                }, timeout.Token);
            }
            finally
            {
                pinned.Handle.Dispose();
            }

            await ReceiveStaticImagePreviewAsync(
                channel,
                host,
                parentRequestId,
                timeout.Token);
            Assert.False(TryOverwriteFile(physicalPath));

            string metadataRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await channel.SendAsync(
                new PreviewImageMetadataOpen(metadataRequestId, parentRequestId),
                timeout.Token);
            // The metadata-open message is ordered before this close on the same pipe. RasterHost
            // must therefore acquire a child lease before releasing the retained parent source.
            await channel.SendAsync(new PreviewClose(parentRequestId), timeout.Token);

            PreviewImageMetadataReady? metadataReady = null;
            while (metadataReady is null)
            {
                ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                    ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before returning HANDLE image metadata.");
                if (message is PreviewError error && error.RequestId == metadataRequestId)
                    throw new Xunit.Sdk.XunitException(error.Message);
                if (message is PreviewImageMetadataReady ready
                    && ready.RequestId == metadataRequestId)
                {
                    metadataReady = ready;
                }
                else if (message is PreviewSurface surface)
                {
                    await channel.SendAsync(new PreviewSurfaceRelease(surface.TransferId), timeout.Token);
                }
            }

            Assert.Equal(parentRequestId, metadataReady.PreviewRequestId);
            Assert.Equal("PNG", metadataReady.Metadata.Format);
            Assert.Equal((uint)2, metadataReady.Metadata.Width);
            Assert.Equal((uint)1, metadataReady.Metadata.Height);

            await channel.SendAsync(
                new PreviewImageMetadataClose(metadataRequestId),
                timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public async Task Windows_metadata_supplement_reads_bmp_from_the_retained_handle_after_parent_close()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string pipeName = $"quicklook_next_raster_wic_metadata_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        string physicalPath = Path.Combine(Path.GetTempPath(), $"quicklook-next-wic-metadata-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(Path.GetTempPath(), $"missing-wic-metadata-{Guid.NewGuid():N}.bmp");
        byte[] image = CreateOnePixelBmp();
        bool hostExited = false;

        try
        {
            await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
            Assert.False(File.Exists(logicalPath));
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string parentRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            try
            {
                long hostHandle = WindowsHandleTransfer.DuplicateFileToProcess(
                    pinned.Handle,
                    host.SafeHandle);
                var probe = new FileProbe(logicalPath, ".bmp", image[..16])
                {
                    Kind = "image",
                    Size = pinned.Length,
                };
                await channel.SendAsync(new PreviewOpenHandle(
                    parentRequestId,
                    hostHandle,
                    pinned.Length,
                    logicalPath,
                    probe)
                {
                    TargetWidth = 64,
                    TargetHeight = 64,
                }, timeout.Token);
            }
            finally
            {
                pinned.Handle.Dispose();
            }

            await ReceiveStaticImagePreviewAsync(channel, host, parentRequestId, timeout.Token);
            Assert.False(TryOverwriteFile(physicalPath));

            string metadataRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await channel.SendAsync(
                new PreviewImageMetadataOpen(metadataRequestId, parentRequestId),
                timeout.Token);
            await channel.SendAsync(new PreviewClose(parentRequestId), timeout.Token);

            PreviewImageMetadataReady? metadataReady = null;
            while (metadataReady is null)
            {
                ControlMessage message = await channel.ReceiveAsync(timeout.Token)
                    ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before returning WIC HANDLE image metadata.");
                if (message is PreviewError error && error.RequestId == metadataRequestId)
                    throw new Xunit.Sdk.XunitException(error.Message);
                if (message is PreviewImageMetadataReady ready
                    && ready.RequestId == metadataRequestId)
                {
                    metadataReady = ready;
                }
                else if (message is PreviewSurface surface)
                {
                    await channel.SendAsync(
                        new PreviewSurfaceRelease(surface.TransferId),
                        timeout.Token);
                }
            }

            Assert.Equal(parentRequestId, metadataReady.PreviewRequestId);
            Assert.Equal("BMP", metadataReady.Metadata.Format);
            Assert.Equal((uint)1, metadataReady.Metadata.Width);
            Assert.Equal((uint)1, metadataReady.Metadata.Height);
            Assert.InRange(
                metadataReady.Metadata.HorizontalResolution ?? 0,
                95.9,
                96.1);
            Assert.InRange(
                metadataReady.Metadata.VerticalResolution ?? 0,
                95.9,
                96.1);

            await channel.SendAsync(
                new PreviewImageMetadataClose(metadataRequestId),
                timeout.Token);
            await WaitUntilAsync(() => TryOverwriteFile(physicalPath), timeout.Token);
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try
            {
                hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
            }
            finally
            {
                try { File.Delete(physicalPath); } catch { }
            }
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    [Fact]
    public async Task Windows_property_handler_reads_a_missing_logical_image_from_the_retained_handle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string physicalPath = Path.Combine(
            Path.GetTempPath(),
            $"quicklook-next-property-handler-{Guid.NewGuid():N}.bin");
        string logicalPath = Path.Combine(
            Path.GetTempPath(),
            $"missing-property-handler-{Guid.NewGuid():N}.bmp");
        byte[] image = CreateOnePixelBmp();

        try
        {
            await File.WriteAllBytesAsync(physicalPath, image, timeout.Token);
            Assert.False(File.Exists(logicalPath));
            var pinned = WindowsHandleTransfer.OpenPinnedReadOnlyFile(physicalPath);
            try
            {
                ImageMetadata? metadata =
                    await WindowsPropertyHandlerMetadataReader.TryReadHandleAsync(
                        pinned.Handle,
                        pinned.Length,
                        Path.GetFileName(logicalPath),
                        TimeSpan.FromSeconds(5),
                        timeout.Token);

                Assert.NotNull(metadata);
                Assert.Equal((uint)1, metadata.Width);
                Assert.Equal((uint)1, metadata.Height);
                Assert.InRange(metadata.HorizontalResolution ?? 0, 95.9, 96.1);
                Assert.InRange(metadata.VerticalResolution ?? 0, 95.9, 96.1);
            }
            finally
            {
                pinned.Handle.Dispose();
            }
            Assert.False(File.Exists(logicalPath));
        }
        finally
        {
            try { File.Delete(physicalPath); } catch { }
        }
    }

    [Fact]
    public void Windows_property_handler_stream_uses_raw_pointer_read_write_abi()
    {
        Type streamInterface = typeof(WindowsPropertyHandlerMetadataReader.IRawComStream);
        Assert.Equal(
            new Guid("0000000C-0000-0000-C000-000000000046"),
            streamInterface.GUID);

        var read = streamInterface.GetMethod(
            nameof(WindowsPropertyHandlerMetadataReader.IRawComStream.Read));
        Assert.NotNull(read);
        Assert.Equal(typeof(int), read.ReturnType);
        Assert.Equal(
            [typeof(nint), typeof(uint), typeof(nint)],
            read.GetParameters().Select(static parameter => parameter.ParameterType));

        var write = streamInterface.GetMethod(
            nameof(WindowsPropertyHandlerMetadataReader.IRawComStream.Write));
        Assert.NotNull(write);
        Assert.Equal(typeof(int), write.ReturnType);
        Assert.Equal(
            [typeof(nint), typeof(uint), typeof(nint)],
            write.GetParameters().Select(static parameter => parameter.ParameterType));
        Assert.DoesNotContain(
            streamInterface.GetMethods().SelectMany(static method => method.GetParameters()),
            static parameter => parameter.ParameterType == typeof(byte[]));
    }

    [Fact]
    public void Windows_property_handler_stream_rejects_oversized_read_before_touching_source()
    {
        byte[] sourceBytes = [1, 2, 3, 4];
        using var source = new MemoryStream(sourceBytes, writable: false);
        using var stream = new WindowsPropertyHandlerMetadataReader.ReadOnlyComStream(
            source,
            source.Length,
            CancellationToken.None);
        nint buffer = Marshal.AllocHGlobal(sourceBytes.Length);
        nint bytesRead = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            Marshal.WriteInt32(bytesRead, -1);
            int oversized = stream.Read(
                buffer,
                WindowsPropertyHandlerMetadataReader.ReadOnlyComStream.MaxSingleReadBytes + 1,
                bytesRead);

            Assert.Equal(unchecked((int)0x80030009), oversized);
            Assert.Equal(0, Marshal.ReadInt32(bytesRead));
            Assert.Equal(0, source.Position);

            int success = stream.Read(buffer, (uint)sourceBytes.Length, bytesRead);
            Assert.Equal(0, success);
            Assert.Equal(sourceBytes.Length, Marshal.ReadInt32(bytesRead));
            Assert.Equal(sourceBytes.Length, source.Position);
            byte[] copied = new byte[sourceBytes.Length];
            Marshal.Copy(buffer, copied, 0, copied.Length);
            Assert.Equal(sourceBytes, copied);
        }
        finally
        {
            Marshal.FreeHGlobal(bytesRead);
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public async Task System_metadata_drain_watchdog_has_a_hard_grace_bound()
    {
        var pending = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var stopwatch = Stopwatch.StartNew();

        bool drained = await SystemImageMetadataReader.DrainsWithinGraceAsync(
            pending.Task,
            TimeSpan.FromMilliseconds(50));

        stopwatch.Stop();
        Assert.False(drained);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(2));
        pending.TrySetResult();
        Assert.True(await SystemImageMetadataReader.DrainsWithinGraceAsync(
            pending.Task,
            TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Image_metadata_merge_precedence_is_native_then_property_handler_then_wic()
    {
        var native = new ImageMetadata
        {
            Format = "PNG",
            Title = "native",
            Width = 10,
            HdrTransferFunction = "PQ",
        };
        var propertyHandler = new ImageMetadata
        {
            Format = "Property",
            Title = "property",
            Width = 20,
            Height = 21,
            VerticalResolution = 72,
            HdrColorPrimaries = "BT.2020",
        };
        var wic = new ImageMetadata
        {
            Format = "WIC",
            Width = 30,
            Height = 31,
            HorizontalResolution = 96,
            VerticalResolution = 97,
            HdrMetadataComplete = true,
        };

        ImageMetadata? merged = SystemImageMetadataReader.Merge(
            WindowsPropertyHandlerMetadataReader.Merge(native, propertyHandler),
            wic);

        Assert.NotNull(merged);
        Assert.Equal("PNG", merged.Format);
        Assert.Equal("native", merged.Title);
        Assert.Equal((uint)10, merged.Width);
        Assert.Equal((uint)21, merged.Height);
        Assert.Equal(96, merged.HorizontalResolution);
        Assert.Equal(72, merged.VerticalResolution);
        Assert.Equal("PQ", merged.HdrTransferFunction);
        Assert.Equal("BT.2020", merged.HdrColorPrimaries);
        Assert.True(merged.HdrMetadataComplete);
    }

    [Fact]
    public async Task Image_metadata_child_with_missing_parent_fails_closed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string pipeName = $"quicklook_next_raster_metadata_missing_test_{Environment.ProcessId}_{RandomNumberGenerator.GetHexString(16)}";
        string token = RandomNumberGenerator.GetHexString(32);
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        string hostPath = Path.Combine(AppContext.BaseDirectory, "RasterHost", "QuickLook.Next.RasterHost.exe");
        using Process host = Process.Start(new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--session-token", token },
        }) ?? throw new InvalidOperationException("RasterHost did not start");
        bool hostExited = false;

        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var channel = new PipeChannel(pipe);
            await channel.SendAsync(new Hello(Environment.ProcessId, token), timeout.Token);
            Assert.IsType<HostReady>(await channel.ReceiveAsync(timeout.Token));

            string metadataRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            string missingParentRequestId = RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
            await channel.SendAsync(
                new PreviewImageMetadataOpen(metadataRequestId, missingParentRequestId),
                timeout.Token);

            var error = Assert.IsType<PreviewError>(
                await channel.ReceiveAsync(timeout.Token));
            Assert.Equal(metadataRequestId, error.RequestId);
            Assert.Contains("no longer available", error.Message, StringComparison.OrdinalIgnoreCase);
            await channel.SendAsync(
                new PreviewImageMetadataClose(metadataRequestId),
                timeout.Token);
        }
        finally
        {
            hostExited = await RasterHostProcessTestHelper.CompleteAsync(pipe, host);
        }
        RasterHostProcessTestHelper.AssertCleanExit(host, hostExited);
    }

    private static async Task<PreviewSurface> ReceiveStaticImagePreviewAsync(
        PipeChannel channel,
        Process host,
        string requestId,
        CancellationToken cancellationToken,
        string? canceledRequestId = null,
        RasterHostMessageReader? receiver = null)
    {
        PreviewSurface? surface = null;
        PreviewReady? ready = null;
        PreviewImageWaveform? waveform = null;
        PreviewImageThumbnail? thumbnail = null;
        while (surface is null || ready is null || waveform is null || thumbnail is null)
        {
            ControlMessage message = await (receiver is null
                ? channel.ReceiveAsync(cancellationToken)
                : receiver.ReceiveAsync(cancellationToken))
                ?? throw RasterHostProcessTestHelper.HostClosed(host, "RasterHost closed before completing the parent image preview.");
            // Output may have been queued before the host processed close. Dispose its transfer
            // without letting it satisfy the replacement request's completion conditions.
            if (canceledRequestId is not null)
            {
                switch (message)
                {
                    case PreviewSurface canceledSurface when canceledSurface.RequestId == canceledRequestId:
                        await channel.SendAsync(new PreviewSurfaceRelease(canceledSurface.TransferId), cancellationToken);
                        continue;
                    case PreviewReady canceledReady when canceledReady.RequestId == canceledRequestId:
                    case PreviewImageWaveform canceledWaveform when canceledWaveform.RequestId == canceledRequestId:
                    case PreviewImageThumbnail canceledThumbnail when canceledThumbnail.RequestId == canceledRequestId:
                    case PreviewError canceledError when canceledError.RequestId == canceledRequestId:
                        continue;
                }
            }
            if (message is PreviewError error)
                throw new Xunit.Sdk.XunitException(error.Message);
            if (message is PreviewSurface receivedSurface)
            {
                surface = receivedSurface;
                using var localSurfaceHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(
                    WindowsHandleTransfer.DuplicateHandleFromProcess(host.SafeHandle, surface.SharedHandle),
                    ownsHandle: true);
                Assert.False(localSurfaceHandle.IsInvalid);
                await channel.SendAsync(
                    new PreviewSurfaceRelease(surface.TransferId),
                    cancellationToken);
            }
            ready = message as PreviewReady ?? ready;
            waveform = message as PreviewImageWaveform ?? waveform;
            if (message is PreviewImageThumbnail receivedThumbnail)
            {
                Assert.NotNull(ready); // Optional sidecars must follow readiness, never delay it.
                thumbnail = receivedThumbnail;
            }
        }

        Assert.Equal(requestId, ready.RequestId);
        Assert.Equal(requestId, surface.RequestId);
        Assert.Equal(requestId, waveform.RequestId);
        Assert.Equal(requestId, thumbnail.RequestId);
        Assert.True(thumbnail.HasValidPixels());
        Assert.Contains(Enumerable.Range(0, thumbnail.Width * thumbnail.Height),
            pixel => thumbnail.Bgra[pixel * 4 + 3] > 0);
        return surface;
    }

    private static bool TryOverwriteFile(string path)
    {
        try
        {
            File.WriteAllText(path, "released");
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void WriteMixedPreviewLatencyReport(
        IReadOnlyCollection<MixedPreviewLatencySample> samples,
        bool cancelBeforeReceiving)
    {
        string? directory = Environment.GetEnvironmentVariable("QL_RASTER_LATENCY_REPORT_DIR");
        if (string.IsNullOrWhiteSpace(directory))
            return;

        Directory.CreateDirectory(directory);
        string suffix = cancelBeforeReceiving ? "cancel-before-receiving" : "normal";
        string path = Path.Combine(directory, $"mixed-format-{suffix}.json");
        var report = new MixedPreviewLatencyReport(
            "quicklook-next.raster-mixed-latency.v1",
            DateTimeOffset.UtcNow,
            cancelBeforeReceiving,
            samples);
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
    }

    private sealed record MixedPreviewLatencyReport(
        string Schema,
        DateTimeOffset GeneratedUtc,
        bool CancelBeforeReceiving,
        IReadOnlyCollection<MixedPreviewLatencySample> Samples);

    private static void WriteRasterResourceReport(IReadOnlyCollection<RasterResourceSample> samples, bool injectedLeak)
    {
        string? directory = Environment.GetEnvironmentVariable("QL_RASTER_RESOURCE_REPORT_DIR");
        if (string.IsNullOrWhiteSpace(directory))
            return;
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"image-handles-{injectedLeak}-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { InjectedLeak = injectedLeak, Samples = samples }));
    }

    private sealed record RasterResourceSample(int Cycle, int Handles, int Threads);

    private sealed record MixedPreviewLatencySample(
        string Format,
        int Round,
        bool CancelBeforeReceiving,
        double OpenToCompleteMs,
        double? CancelToReadyMs,
        double CloseToWritableMs);

    private static byte[] CreateOnePixelBmp()
    {
        byte[] bytes = new byte[58];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(34), 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(38), 3780);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(42), 3780);
        bytes[56] = 0xFF;
        return bytes;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
            await Task.Delay(20, cancellationToken);
    }
}
