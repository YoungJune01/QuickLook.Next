using System.Net;
using System.Security.Cryptography;

namespace QuickLook.Next.Core;

public static class InstallerUpdateDownload
{
    public static async Task DownloadAsync(InstallerUpdateAsset asset, Stream destination, IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        await DownloadAsync(client, asset, destination, progress, deadline.Token).ConfigureAwait(false);
    }

    internal static async Task DownloadAsync(HttpClient client, InstallerUpdateAsset asset, Stream destination,
        IProgress<int>? progress, CancellationToken cancellationToken)
    {
        Uri uri = asset.DownloadUri;
        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("QuickLook-Next-Installer-Update");
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (redirects >= 3 || response.Headers.Location is not { IsAbsoluteUri: true } next
                    || next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0
                    || next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("Untrusted installer redirect.");
                uri = next;
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK
                || (response.Content.Headers.ContentLength is long advertised && advertised != asset.Length))
                throw new InvalidDataException("Unexpected installer response.");
            await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[64 * 1024];
            long received = 0;
            int lastProgress = 0;
            while (true)
            {
                int read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                received += read;
                if (received > asset.Length)
                    throw new InvalidDataException("Installer exceeded declared size.");
                hash.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                int percent = (int)(received * 100 / asset.Length);
                if (percent > lastProgress && percent < 100)
                {
                    lastProgress = percent;
                    progress?.Report(percent);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (received != asset.Length || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
                Convert.FromHexString(asset.Sha256)))
                throw new InvalidDataException("Installer length or checksum did not match.");
            return;
        }
    }
}
