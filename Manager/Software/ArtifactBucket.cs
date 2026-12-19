using System.Net;
using System.Security.Cryptography;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Manager;

internal sealed record ArtifactBucket(string Bucket = "", string Region = "", string Endpoint = "", string Prefix = "",
    string Access = "", string Secret = "", bool PathStyle = false)
{
    public string Ca { get; init; } = "";
    public override string ToString() => "Artifact cache (redacted)";

    internal ArtifactBucket Validate()
    {
        // Apply the same bucket, signing region, CA and HTTPS origin rules as backup storage.
        var settings = new BackupSettings
        {
            Endpoint = Endpoint,
            Region = Region,
            Bucket = Bucket,
            Access = Access,
            Secret = Secret,
            Prefix = Prefix == "" ? "talos-manager" : Prefix,
            Ca = Ca,
            PathStyle = PathStyle
        }.Prepare(new());
        return this with { Region = settings.Region, Prefix = settings.Prefix, Ca = settings.Ca };
    }

    private string Key(string digest)
    {
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigitLower))
            throw new SafeError("Invalid SHA-256 artifact key.");
        return $"{Prefix}/artifacts/sha256/{digest}";
    }

    internal Task<long?> Size(string digest, CancellationToken ct) =>
        WithClient<long?>(async (settings, client, token) =>
        {
            try
            {
                var metadata = await client.GetObjectMetadataAsync(settings.Bucket, settings.Key(digest), token);
                if (metadata.ContentLength < 0) throw new SafeError("S3 did not report the artifact size.");
                return metadata.ContentLength;
            }
            catch (AmazonS3Exception e) when (Missing(e)) { return null; }
        }, ct, 30);

    private static bool Missing(AmazonS3Exception error) =>
        error.StatusCode == HttpStatusCode.NotFound && error.ErrorCode != "NoSuchBucket";

    // The caller checks the bytes against the approved catalog before publishing the local file.
    internal Task<bool> Get(string digest, Stream destination, long limit, CancellationToken ct) =>
        WithClient(async (settings, client, token) =>
        {
            try
            {
                await Read(client, settings.Bucket, settings.Key(digest), destination, limit, token);
                return true;
            }
            catch (AmazonS3Exception e) when (Missing(e)) { return false; }
        }, ct);

    internal Task Put(string digest, string verifiedPath, CancellationToken ct) =>
        WithClient(async (settings, client, token) =>
        {
            var key = settings.Key(digest);
            await using var file = File.OpenRead(verifiedPath);
            if (file.Length is <= 0 or > 512L * 1024 * 1024 ||
                Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) != digest)
                throw new SafeError("Artifact changed before upload. S3 cache unchanged.");
            file.Position = 0;
            await Write(client, settings.Bucket, key, file, token);
            return true;
        }, ct);

    internal Task Test(CancellationToken ct) =>
        WithClient(async (settings, client, token) =>
        {
            // A fixed tiny probe avoids accumulating temporary keys or requiring DeleteObject.
            var key = $"{settings.Prefix}/artifacts/probe";
            using var source = new MemoryStream("artifact-cache-v1"u8.ToArray());
            await Write(client, settings.Bucket, key, source, token);
            using var copy = new MemoryStream();
            await Read(client, settings.Bucket, key, copy, source.Length, token);
            if (!copy.ToArray().SequenceEqual(source.ToArray()))
                throw new SafeError("The S3 cache test object did not match after download.");
            return true;
        }, ct, 30);

    private static Task Write(AmazonS3Client client, string bucket, string key, Stream source, CancellationToken ct) =>
        client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = source,
            AutoCloseStream = false,
            UseChunkEncoding = false
        }, ct);

    private static async Task Read(AmazonS3Client client, string bucket, string key, Stream destination, long limit, CancellationToken ct)
    {
        using var response = await client.GetObjectAsync(bucket, key, ct);
        if (response.ContentLength > limit) throw new SafeError("S3 artifact exceeds the approved size limit.");
        var buffer = new byte[81920];
        long bytes = 0;
        while (await response.ResponseStream.ReadAsync(buffer, ct) is int count && count > 0)
        {
            bytes += count;
            if (bytes > limit) throw new SafeError("S3 artifact exceeds the approved size limit.");
            await destination.WriteAsync(buffer.AsMemory(0, count), ct);
        }
    }

    private async Task<T> WithClient<T>(Func<ArtifactBucket, AmazonS3Client, CancellationToken, Task<T>> action,
        CancellationToken ct, int seconds = 300)
    {
        var settings = Validate();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            var options = new AmazonS3Config
            {
                ForcePathStyle = settings.PathStyle,
                MaxErrorRetry = 1,
                IgnoreConfiguredEndpointUrls = true,
                HttpClientFactory = new S3Transport(settings.Ca)
            };
            if (settings.Endpoint == "") options.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
            else
            {
                options.ServiceURL = settings.Endpoint;
                options.AuthenticationRegion = settings.Region;
            }
            using var client = new AmazonS3Client(new BasicAWSCredentials(settings.Access, settings.Secret), options);
            return await action(settings, client, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (SafeError) { throw; }
        catch (Exception e)
        {
            ct.ThrowIfCancellationRequested();
            throw new SafeError(e switch
            {
                OperationCanceledException => "The S3 cache request timed out. Check connectivity and retry.",
                AmazonS3Exception { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } =>
                    "S3 cache access denied. Check credentials, signing region and GetObject and PutObject permissions.",
                AmazonS3Exception { ErrorCode: "NoSuchBucket" } => "S3 cache bucket not found. Check bucket and region.",
                _ => "S3 cache request failed. Check the HTTPS endpoint, CA trust, network and bucket settings."
            });
        }
    }
}
