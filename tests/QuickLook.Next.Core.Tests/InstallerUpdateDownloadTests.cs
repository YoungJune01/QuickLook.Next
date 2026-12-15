using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class InstallerUpdateDownloadTests
{
    private const string Setup = "QuickLook.Next-Setup-1.2.3-win-x64.exe";
    private const string Archive = "QuickLook.Next-1.2.3-portable-win-x64.zip";
    private const string Prefix = ProjectRepository.DownloadPrefix + "v1.2.3/";
    private static readonly byte[] Payload = [1, 2, 3];
    private static string Hash => Convert.ToHexString(SHA256.HashData(Payload));

    [Fact]
    public void Old_feeds_still_work_without_an_installable_asset()
        => Assert.Null(Parse(InstallerRecord(), includeInstaller: false).Installer);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(268435457)]
    public void Rejects_unbounded_installer_size(long size)
        => Assert.Throws<FormatException>(() => Parse(InstallerRecord(size: size)));

    [Theory]
    [InlineData("https://example.com/new.exe", Setup)]
    [InlineData(Prefix + Archive, Archive)]
    [InlineData(Prefix + Setup + "?next=untrusted", Setup)]
    [InlineData(Prefix + Setup, "QuickLook.Next-Setup-1.2.2-win-x64.exe")]
    public void Rejects_inconsistent_installer_identity(string url, string file)
        => Assert.Throws<FormatException>(() => Parse(InstallerRecord(url: url, file: file)));

    [Fact]
    public async Task Downloads_a_verified_installer_from_the_github_cdn()
    {
        var handler = new Handler(
            _ => Redirect("https://release-assets.githubusercontent.com/assets/test"),
            _ => Response([1, 2, 3]));
        using var client = new HttpClient(handler);
        using var result = new MemoryStream();
        await InstallerUpdateDownload.DownloadAsync(client, Asset(), result, null, CancellationToken.None);
        Assert.Equal(Payload, result.ToArray());
        Assert.Equal(new[] { Prefix + Setup, "https://release-assets.githubusercontent.com/assets/test" }, handler.Requests);
    }

    [Theory]
    [InlineData("https://example.com/new.exe")]
    [InlineData("https://release-assets.githubusercontent.com.example.com/new.exe")]
    [InlineData("http://release-assets.githubusercontent.com/new.exe")]
    [InlineData("https://release-assets.githubusercontent.com:444/new.exe")]
    [InlineData("/another.exe")]
    public async Task Does_not_follow_untrusted_redirects(string destination)
    {
        var handler = new Handler(_ => Redirect(destination));
        using var client = new HttpClient(handler);
        using var result = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => InstallerUpdateDownload.DownloadAsync(client, Asset(), result,
            null, CancellationToken.None));
        Assert.Single(handler.Requests);
        Assert.Equal(0, result.Length);
    }

    [Fact]
    public async Task Bounds_chained_redirects()
    {
        using var client = new HttpClient(new Handler(Enumerable.Repeat<Func<HttpRequestMessage, HttpResponseMessage>>(
            _ => Redirect("https://release-assets.githubusercontent.com/assets/test"), 4).ToArray()));
        using var result = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => InstallerUpdateDownload.DownloadAsync(client, Asset(), result,
            null, CancellationToken.None));
    }

    [Theory]
    [InlineData(new byte[] { 1, 2 })]
    [InlineData(new byte[] { 1, 2, 3, 4 })]
    [InlineData(new byte[] { 1, 2, 4 })]
    public async Task Rejects_truncated_oversize_and_wrong_hash_bodies(byte[] bytes)
    {
        using var client = new HttpClient(new Handler(_ => Response(bytes)));
        using var result = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => InstallerUpdateDownload.DownloadAsync(client, Asset(), result,
            null, CancellationToken.None));
        Assert.InRange(result.Length, 0, Payload.Length);
    }

    [Fact]
    public async Task Cancellation_during_body_read_disposes_the_response()
    {
        using var body = new Stall();
        using var client = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }));
        using var token = new CancellationTokenSource();
        Task download = InstallerUpdateDownload.DownloadAsync(client, Asset(), Stream.Null, null, token.Token);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await token.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.True(body.Disposed);
    }

    private static object InstallerRecord(string url = Prefix + Setup, string file = Setup, long size = 3)
        => new { file, downloadUrl = url, sha256 = Hash, size };

    private static InstallerUpdateAsset Asset() => Parse(InstallerRecord()).Installer!;

    private static UpdateMetadata Parse(object installer, bool includeInstaller = true)
    {
        var feed = new Dictionary<string, object>
        {
            ["schemaVersion"] = 1,
            ["version"] = "1.2.3",
            ["tag"] = "v1.2.3",
            ["channel"] = "stable",
            ["architecture"] = "x64",
            ["minimumWindowsBuild"] = 17763,
            ["publishedAt"] = "2026-01-01T12:00:00Z",
            ["file"] = Archive,
            ["downloadUrl"] = Prefix + Archive,
            ["sha256"] = Hash,
        };
        if (includeInstaller) feed.Add("installer", installer);
        return UpdateMetadata.Parse(JsonSerializer.SerializeToUtf8Bytes(feed));
    }

    private static HttpResponseMessage Redirect(string target) => new(HttpStatusCode.Redirect)
    { Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) } };
    private static HttpResponseMessage Response(byte[] data) => new(HttpStatusCode.OK)
    { Content = new StreamContent(new NonSeekable(data)) };

    private sealed class Handler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(responses[Requests.Count - 1](request));
        }
    }

    private class NonSeekable(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class Stall() : NonSeekable([])
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
