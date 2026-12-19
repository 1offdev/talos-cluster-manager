using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Manager;

internal static class ArtifactBucketChecks
{
    internal static async Task Run(string root)
    {
        using var key = RSA.Create(2048);
        var signing = new CertificateRequest("CN=Artifact test CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        signing.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var certificate = signing.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var app = builder.Build();
        var objects = new Dictionary<string, byte[]>();
        app.Run(async context =>
        {
            var path = context.Request.Path.Value!;
            var auth = context.Request.Headers.Authorization.ToString();
            if (!auth.StartsWith("AWS4-HMAC-SHA256 Credential=cache-test/") || !auth.Contains("/us-east-1/s3/aws4_request"))
            {
                context.Response.StatusCode = 403;
                await context.Response.WriteAsync("<Error><Code>AccessDenied</Code><Message>synthetic-secret</Message></Error>");
            }
            else if (context.Request.Method == "PUT")
            {
                using var data = new MemoryStream();
                await context.Request.Body.CopyToAsync(data);
                objects[path] = data.ToArray();
            }
            else if (context.Request.Method is "GET" or "HEAD" && objects.TryGetValue(path, out var bytes))
            {
                context.Response.ContentLength = bytes.Length;
                if (context.Request.Method == "GET") await context.Response.Body.WriteAsync(bytes);
            }
            else
            {
                context.Response.StatusCode = 404;
                await context.Response.WriteAsync("<Error><Code>NoSuchKey</Code></Error>");
            }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        await app.StartAsync(ct);
        try
        {
            var bucket = new ArtifactBucket("cache-test", "", app.Urls.Single(), "", "cache-test", "synthetic-secret", true)
            {
                Ca = certificate.ExportCertificatePem()
            }.Validate();
            if (bucket.Region != "us-east-1" || bucket.Prefix != "talos-manager" || bucket.ToString().Contains("synthetic-secret"))
                throw new Exception("Invalid S3 cache defaults or secret disclosure.");
            foreach (var invalid in new[] { bucket with { Endpoint = "http://example.invalid" }, bucket with { Prefix = "../backup" },
                bucket with { Endpoint = "", Ca = "", Region = "" }, bucket with { Access = "" } })
            {
                try { invalid.Validate(); throw new Exception("Invalid S3 cache target accepted."); }
                catch (SafeError) { }
            }
            await bucket.Test(ct);
            var file = Path.Combine(root, "artifact-test.bin");
            byte[] data = "verified fixture"u8.ToArray();
            var digest = Convert.ToHexStringLower(SHA256.HashData(data));
            await File.WriteAllBytesAsync(file, data, ct);
            if (await bucket.Size(digest, ct) != null) throw new Exception("S3 HEAD reported a missing key as present.");
            if (await bucket.Get(digest, Stream.Null, 128, ct)) throw new Exception("Missing S3 artifact reported as available.");
            await bucket.Put(digest, file, ct);
            if (await bucket.Size(digest, ct) != data.Length) throw new Exception("Incorrect S3 HEAD size.");
            await Reject(() => (bucket with { Access = "denied" }).Size(digest, ct));
            using var destination = new MemoryStream();
            if (!await bucket.Get(digest, destination, data.Length, ct) || !data.SequenceEqual(destination.ToArray()) ||
                !objects.ContainsKey("/cache-test/talos-manager/artifacts/sha256/" + digest))
                throw new Exception("Incorrect S3 artifact or prefix.");
            await Reject(() => bucket.Get(digest, Stream.Null, data.Length - 1, ct));
            await Reject(() => bucket.Put(new string('a', 64), file, ct));
            await Reject(() => bucket.Get("../invalid", Stream.Null, 128, ct));
            await Reject(() => (bucket with { Access = "denied" }).Get(digest, Stream.Null, 128, ct));
            await Reject(() => (bucket with { Ca = "" }).Get(digest, Stream.Null, 128, ct));
            try
            {
                await bucket.Get(digest, Stream.Null, 128, new CancellationToken(true));
                throw new Exception("S3 cache ignored cancellation.");
            }
            catch (OperationCanceledException) { }
            if (objects.Count != 2) throw new Exception("Unexpected S3 cache writes.");
            await Migration(root, bucket with { Prefix = "cache-migration" }, objects, data, digest, ct);
            Console.WriteLine("PASS S3 artifact cache, TLS trust, signed put/get/head, prefix, size limits, missing key, cancellation and redaction");
        }
        finally { await app.StopAsync(); }
    }

    private static async Task Migration(string root, ArtifactBucket bucket, Dictionary<string, byte[]> objects,
        byte[] data, string digest, CancellationToken ct)
    {
        var state = Directory.CreateDirectory(Path.Combine(root, "migration-state")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(root, "migration-cache")).FullName;
        var file = Path.Combine(cache, digest + ".artifact");
        var key = $"/{bucket.Bucket}/{bucket.Prefix}/artifacts/sha256/{digest}";
        var vault = new Vault(new EphemeralDataProtectionProvider());
        var log = new OperationLog(state, writer: TextWriter.Null);
        var item = new Artifact("test", "Example", "Integration", "1.0", "https://example.invalid/test.yaml", digest, 128);
        long free = 2L << 30;
        ArtifactStore Open() => new(state, cache, vault, log, [item], () => free);
        async Task Copy(ArtifactStore store, MigrationPlan plan)
        {
            store.Migrate(plan);
            while (store.Checking) await Task.Delay(20, ct);
        }

        var settings = new SourceSettings("", false, false, bucket) { LimitMiB = 256 };
        await File.WriteAllBytesAsync(file, data, ct);
        using (var store = Open())
        {
            await store.StartAsync(ct);
            try
            {
                await store.Save(settings, ct);
                objects[key] = new byte[data.Length];
                await Copy(store, await store.Preview(true, ct));
                if (!store.Status.Contains("checksum mismatch") || !(await File.ReadAllBytesAsync(file, ct)).SequenceEqual(data))
                    throw new Exception("Local artifact was not retained after corrupt S3 readback.");
                objects.Remove(key);
                var upload = await store.Preview(true, ct);
                if (!upload.Fits || upload.Count != 1 || upload.Bytes != data.Length)
                    throw new Exception("S3 upload preview missed the verified local artifact.");
                await Copy(store, upload);
                if (!objects.TryGetValue(key, out var uploaded) || !data.SequenceEqual(uploaded) ||
                    File.Exists(file) || store.Rows().Single().RemoteBytes != data.Length)
                    throw new Exception("Migration to S3 failed to move the verified artifact.");
            }
            finally { await store.StopAsync(ct); }
        }

        foreach (var path in Directory.EnumerateFiles(state, "*", SearchOption.AllDirectories))
            if ((await File.ReadAllTextAsync(path, ct)).Contains(bucket.Secret))
                throw new Exception("S3 cache secret persisted in plaintext.");

        using var restarted = Open();
        await restarted.StartAsync(ct);
        try
        {
            if (restarted.Settings.S3 != bucket) throw new Exception("Protected S3 settings did not survive restart.");
            var retained = bucket with { Access = "", Secret = "" };
            await Reject(() => restarted.Save(settings with { S3 = retained with { Prefix = "other" } }, ct));
            await restarted.Save(settings with { S3 = retained }, ct);
            free = 0;
            var full = await restarted.Preview(false, ct);
            if (full.Fits || full.AdditionalBytes != data.Length)
                throw new Exception("Migration preview ignored low disk space.");
            await Reject(() => { restarted.Migrate(full); return Task.CompletedTask; });
            free = 2L << 30;
            var other = Path.Combine(Directory.CreateDirectory(Path.Combine(cache, "clients")).FullName, "existing");
            using (var sparse = File.Create(other)) sparse.SetLength((256L << 20) - data.Length + 1);
            var overLimit = await restarted.Preview(false, ct);
            if (overLimit.Fits || !overLimit.Detail.Contains("cache limit") || overLimit.AdditionalBytes != data.Length)
                throw new Exception("Nested existing files must count against the local cache limit.");
            using (var sparse = File.Create(other)) sparse.SetLength((256L << 20) - data.Length);
            if (!(await restarted.Preview(false, ct)).Fits) throw new Exception("Exact fit should pass.");
            File.Delete(other);
            free = -1;
            if ((await restarted.Preview(false, ct)).Fits) throw new Exception("Unknown disk space must block restoration.");
            free = 2L << 30;
            var stale = await restarted.Preview(false, ct);
            await restarted.Save(settings with { LimitMiB = 512 }, ct);
            await Reject(() => { restarted.Migrate(stale); return Task.CompletedTask; });

            var download = await restarted.Preview(false, ct);
            free = ArtifactStore.ReserveBytes;
            await Copy(restarted, download);
            if (File.Exists(file) || !restarted.Status.Contains("Insufficient disk space"))
                throw new Exception("Migration ignored changed free space after preview.");
            free = 2L << 30;
            objects[key] = new byte[data.Length];
            await Copy(restarted, download);
            if (File.Exists(file) || !objects.ContainsKey(key) || !restarted.Status.Contains("SHA-256 mismatch"))
                throw new Exception("Corrupt S3 readback published or deleted an artifact.");

            objects[key] = data;
            await Copy(restarted, await restarted.Preview(false, ct));
            if (!(await File.ReadAllBytesAsync(file, ct)).SequenceEqual(data) || !data.SequenceEqual(objects[key]) ||
                restarted.UsedBytes != data.Length || restarted.Rows().Single().LocalBytes != data.Length)
                throw new Exception("S3 cache migration did not restore the verified artifact.");
            var present = await restarted.Preview(false, ct);
            if (!present.Files.Single().AlreadyLocal || present.AdditionalBytes != 0)
                throw new Exception("Existing local artifact counted twice.");
            Console.WriteLine("PASS artifact migration round trip, protected settings restart, low disk, stale plans and corrupt readback");
        }
        finally { await restarted.StopAsync(ct); }
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (SafeError e) when (!e.Message.Contains("synthetic-secret")) { return; }
        throw new Exception("Unexpected S3 cache acceptance.");
    }
}
